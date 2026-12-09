using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public static class CoffeeClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly string[] Bases =
    {
        "https://lk.v-onix.com",
        "https://get.v-onix.com",
        "https://in.v-onix.com",
    };

    public static async Task<(bool Ok, string Detail, string? PaymentUrl)> CreateAsync(
        string clientId,
        decimal amount,
        string method = "sbp",
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            client_id = clientId,
            amount = amount,
            payment_method = method
        });
        Exception? last = null;
        foreach (var b in Bases)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, b.TrimEnd('/') + "/api/onixboost/coffee");
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractDetail(body) ?? ("HTTP " + (int)resp.StatusCode), null);
                using var doc = JsonDocument.Parse(body);
                var url = doc.RootElement.TryGetProperty("payment_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(url))
                    return (false, "нет ссылки на оплату", null);
                return (true, "ok", url);
            }
            catch (Exception ex) { last = ex; }
        }
        return (false, last?.Message ?? "нет сети", null);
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
